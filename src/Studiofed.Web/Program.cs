using Microsoft.Net.Http.Headers;
using Amazon.Runtime;
using Amazon.S3;
using Studiofed.Web.Services;
using Studiofed.Web.Data;
using Studiofed.Web.Import.Pixelfed;
using Studiofed.Web.Middleware;
using Studiofed.Web.Options;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Studiofed.Web.Telemetry;
using System.Threading.RateLimiting;

// "migrate", "import-pixelfed …", "update-pixelfed-copies …", "follow-accounts …", "fetch-posts …" and "import-emoji …" run with the server's configuration and exit. Their
// options aren't configuration, so they're kept away from the host's command-line settings.
const string MigrateCommand = "migrate";
var command = args is [MigrateCommand or PixelfedImportCommand.Name or PixelfedCopyUpdateCommand.Name or Studiofed.Web.Commands.FollowAccountsCommand.Name or Studiofed.Web.Commands.FetchPostsCommand.Name or Studiofed.Web.Commands.ImportEmojiCommand.Name or Studiofed.Web.Commands.RefreshRemoteProfilesCommand.Name or Studiofed.Web.Commands.PruneRemoteAccountCommand.Name or Studiofed.Web.Commands.RefreshRemotePostsCommand.Name, ..] ? args[0] : null;
var commandArgs = command is null ? [] : args[1..];
var builder = WebApplication.CreateBuilder(command is null ? args : []);
builder.AddStudiofedTelemetry();

// Log text can come from other servers and from requests, so the console writes each entry's line breaks escaped. A
// formatter named in the configuration (Logging:Console:FormatterName) is used instead.
if (!builder.Environment.IsDevelopment())
{
    builder.Logging.AddConsoleFormatter<EscapingConsoleFormatter, ConsoleFormatterOptions>();
    builder.Services.PostConfigure<ConsoleLoggerOptions>(options => options.FormatterName ??= EscapingConsoleFormatter.FormatterName);
}

builder.Services.AddControllers(options =>
{
    options.Filters.Add<Studiofed.Web.Middleware.AppScopeFilter>();
    options.Filters.Add<Studiofed.Web.Middleware.MovedAccountFilter>();
    options.Filters.Add<Studiofed.Web.Middleware.TwoFactorEnrolmentFilter>();
    options.Filters.Add<Studiofed.Web.Middleware.ImagesBusyFilter>();
    options.ModelBinderProviders.Insert(0, new UtcDateBinderProvider());
});
builder.Services.AddScoped<Studiofed.Web.Middleware.MovedAccountFilter>();
builder.Services.AddScoped<Studiofed.Web.Middleware.AppScopeFilter>();
builder.Services.AddScoped<AppAuthorizations>();
builder.Services.AddScoped<LinkPreviews>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddOpenApi();

builder.Services.Configure<S3Options>(builder.Configuration.GetSection(S3Options.SectionName));
builder.Services.Configure<OpsOptions>(builder.Configuration.GetSection(OpsOptions.SectionName));
builder.Services.AddFederationOptions(builder.Configuration);
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));
builder.Services.Configure<RegistrationOptions>(builder.Configuration.GetSection(RegistrationOptions.SectionName));
builder.Services.Configure<AccountOptions>(builder.Configuration.GetSection(AccountOptions.SectionName));
builder.Services.Configure<AlbumOptions>(builder.Configuration.GetSection(AlbumOptions.SectionName));
builder.Services.Configure<ReplayProtectionOptions>(builder.Configuration.GetSection(ReplayProtectionOptions.SectionName));
builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection(EmailOptions.SectionName));
builder.Services.Configure<AppsOptions>(builder.Configuration.GetSection(AppsOptions.SectionName));
builder.Services.Configure<NetworkOptions>(builder.Configuration.GetSection(NetworkOptions.SectionName));

var replayOptions = builder.Configuration.GetSection(ReplayProtectionOptions.SectionName).Get<ReplayProtectionOptions>() ?? new ReplayProtectionOptions();
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(replayOptions.RedisConnectionString));

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? "Host=localhost;Port=5432;Database=studiofed;Username=studiofed;Password=studiofed";

builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));

// Work that one replica does at a time (migrations, whole-database sweeps) takes a Postgres advisory lock.
builder.Services.AddSingleton<IClusterLock>(_ => new PostgresClusterLock(connectionString));

// Register AWS SDK S3 client configured for any S3-compatible endpoint (AWS, MinIO, RustFS, Ceph …).
builder.Services.AddSingleton<IAmazonS3>(_ =>
{
    var s3 = builder.Configuration.GetSection(S3Options.SectionName).Get<S3Options>() ?? new S3Options();
    var scheme = s3.UseSsl ? "https" : "http";
    var config = new AmazonS3Config
    {
        ServiceURL = $"{scheme}://{s3.Endpoint}",
        ForcePathStyle = true   // required for self-hosted S3-compatible servers
    };
    var credentials = new BasicAWSCredentials(s3.AccessKey, s3.SecretKey);
    return new AmazonS3Client(credentials, config);
});

builder.Services.AddScoped<IMediaStorage, S3MediaStorage>();
builder.Services.AddSingleton<IImageProcessor, VipsImageProcessor>();
builder.Services.AddSingleton<IImageMetadataReader, ExifMetadataReader>();
builder.Services.AddScoped<ExifBackfill>();
builder.Services.AddScoped<BlurHashBackfill>();
builder.Services.AddScoped<AvatarBackfill>();
builder.Services.AddHostedService<MediaBackfillService>();
builder.Services.AddScoped<MediaRenditionService>();
builder.Services.AddSingleton<IRenditionQueue, ChannelRenditionQueue>();
builder.Services.AddHostedService<RenditionBackgroundService>();
builder.Services.AddScoped<RenditionSweep>();
builder.Services.AddHostedService<RenditionSweepService>();
builder.Services.AddScoped<IImageRepository, PostgresImageRepository>();
builder.Services.AddScoped<IUserRepository, PostgresUserRepository>();
builder.Services.AddScoped<IFollowRequestRepository, PostgresFollowRequestRepository>();
builder.Services.AddScoped<IBlockedDomainRepository, PostgresBlockedDomainRepository>();
builder.Services.AddScoped<IBlockedUserRepository, PostgresBlockedUserRepository>();
builder.Services.AddScoped<IModerationRepository, PostgresModerationRepository>();
builder.Services.AddScoped<IInstanceStatsRepository, PostgresInstanceStatsRepository>();
builder.Services.AddScoped<IRelaySubscriptionRepository, PostgresRelaySubscriptionRepository>();
builder.Services.AddScoped<IRelayService, RelayService>();
builder.Services.AddScoped<IRelayParticipationStore, RelayParticipationStore>();
builder.Services.AddScoped<IActivityRepository, PostgresActivityRepository>();
builder.Services.AddScoped<IDeliveryRepository, PostgresDeliveryRepository>();
builder.Services.AddScoped<ServerFailures>();
builder.Services.AddScoped<IAnnounceActivityRepository, PostgresAnnounceActivityRepository>();
builder.Services.AddScoped<IDeleteActivityRepository, PostgresDeleteActivityRepository>();
builder.Services.AddScoped<IUpdateActivityRepository, PostgresUpdateActivityRepository>();
builder.Services.AddScoped<IUndoActivityRepository, PostgresUndoActivityRepository>();
builder.Services.AddScoped<IFederationInboxService, FederationInboxService>();
builder.Services.AddScoped<IFederationDeliveryService, FederationDeliveryService>();
builder.Services.AddSingleton<IActivityPubService, ActivityPubService>();
builder.Services.AddScoped<IOpsAuthService, OpsAuthService>();
builder.Services.AddSingleton<IActivityPubSignatureService, ActivityPubSignatureService>();
builder.Services.AddSingleton<IReplayProtectionService, RedisReplayProtectionService>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<TwoFactor>();
builder.Services.AddScoped<Registrations>();
builder.Services.AddScoped<EmailChanges>();
builder.Services.AddScoped<Invites>();
builder.Services.AddHostedService<SignUpCleanupService>();
builder.Services.AddScoped<Accounts>();
builder.Services.AddScoped<AccountMoves>();
builder.Services.AddScoped<RemoteReports>();
builder.Services.AddScoped<Albums>();
builder.Services.AddScoped<Policies>();
builder.Services.AddScoped<Announcements>();
builder.Services.AddScoped<Branding>();
builder.Services.AddScoped<CustomEmojis>();
builder.Services.AddHostedService<EmojiFetchService>();
builder.Services.AddScoped<MastodonInstance>();
builder.Services.AddScoped<MastodonEntities>();
builder.Services.AddScoped<MastodonLookup>();
builder.Services.AddScoped<MediaUploads>();
builder.Services.AddHostedService<MediaUploadCleanupService>();
builder.Services.AddScoped<SubmissionKeys>();
builder.Services.AddHostedService<SubmissionKeyCleanupService>();
builder.Services.AddScoped<InstanceStatistics>();
builder.Services.AddHostedService<AccountCleanupService>();
builder.Services.AddScoped<DomainBlocks>();
builder.Services.AddHostedService<DomainBlockPurgeService>();
builder.Services.AddScoped<IImagePostingService, ImagePostingService>();
builder.Services.AddScoped<IAdminRecipientResolver, AdminRecipientResolver>();
builder.Services.AddScoped<IEmailNotificationService, EmailNotificationService>();
builder.Services.AddScoped<OutgoingEmails>();
builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
builder.Services.AddScoped<DataSeeder>();
builder.Services.AddScoped<IFederationMonitor, PostgresFederationMonitor>();
builder.Services.AddScoped<IPublicProfiles, PostgresPublicProfiles>();
builder.Services.AddScoped<IRemoteActors, RemoteActors>();
builder.Services.AddScoped<ReplacedActorIds>();
builder.Services.AddHostedService<ReplacedActorIdService>();
builder.Services.AddScoped<IFollows, Follows>();
builder.Services.AddScoped<IMentions, Mentions>();
builder.Services.AddScoped<InboxTrust>();
builder.Services.AddScoped<ForwardedActivities>();
builder.Services.AddScoped<IInstanceActor, InstanceActor>();
builder.Services.AddScoped<IRemotePosts, RemotePosts>();
builder.Services.AddScoped<IRemoteGifs, RemoteGifs>();
builder.Services.AddScoped<ILikes, Likes>();
builder.Services.AddScoped<ILocalBoosts, LocalBoosts>();
builder.Services.AddScoped<IComments, Comments>();
builder.Services.AddScoped<IBoosts, Boosts>();
builder.Services.AddScoped<IRelayFollows, RelayFollows>();
builder.Services.AddOptions<PostOptions>()
    .Bind(builder.Configuration.GetSection(PostOptions.SectionName))
    .Validate(o => o.MaxImagesPerPost is >= 1 and <= 50, "Posts:MaxImagesPerPost must be between 1 and 50.")
    .Validate(o => o.MaxFileBytes is > 0 and <= PostOptions.MaxRequestBytes, "Posts:MaxFileBytes must be positive and at most 256 MB.")
    .Validate(o => o.MaxPixels > 0, "Posts:MaxPixels must be positive.")
    .Validate(o => o.MaxDecodeBytes > 0, "Posts:MaxDecodeBytes must be positive.")
    .Validate(o => o.UploadsPerHalfHour >= 0, "Posts:UploadsPerHalfHour can't be negative.")
    .ValidateOnStart();
builder.Services.AddSingleton<UploadLimits>();
builder.Services.AddSingleton<FederationWorkerStatus>();
builder.Services.AddHostedService<FederationDeliveryBackgroundService>();
builder.Services.AddHostedService<RemoteBackfillService>();
builder.Services.AddHostedService<EmailBackgroundService>();

// Configure HTTP client for federation with timeout
var allowLocalNetwork = builder.Configuration.GetValue<bool>("Federation:AllowLocalNetwork");
builder.Services.AddHttpClient(FederationNetwork.FetchClient, FederationNetwork.Configure)
    .ConfigurePrimaryHttpMessageHandler(() => FederationNetwork.CreateHandler(allowLocalNetwork));
builder.Services.AddHttpClient(FederationNetwork.DeliveryClient, FederationNetwork.Configure)
    .ConfigurePrimaryHttpMessageHandler(() => FederationNetwork.CreateHandler(allowLocalNetwork, followRedirects: false));

// Browser traces go on to the collector (TelemetryController), capped per client address.
builder.Services.AddHttpClient(Studiofed.Web.Controllers.TelemetryController.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait))
        {
            context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        await context.HttpContext.Response.WriteAsJsonAsync(ApiErrors.RateLimited, cancellationToken);
    };
    options.AddPolicy(Studiofed.Web.Controllers.TelemetryController.RateLimitPolicy, context =>
    {
        var perMinute = context.RequestServices.GetRequiredService<IOptions<TelemetryOptions>>().Value.Browser.RequestsPerMinute;
        var client = Studiofed.Web.Middleware.ClientNetwork.Address(context);
        return RateLimitPartition.GetFixedWindowLimiter(client, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, perMinute),
            Window = TimeSpan.FromMinutes(1)
        });
    });
    options.AddPolicy(Studiofed.Web.Controllers.ApiAuthController.SignInRateLimitPolicy, context =>
    {
        var perMinute = context.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value.SignInAttemptsPerMinute;
        var client = Studiofed.Web.Middleware.ClientNetwork.Address(context);
        return RateLimitPartition.GetFixedWindowLimiter(client, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, perMinute),
            Window = TimeSpan.FromMinutes(1)
        });
    });
    options.AddPolicy(Studiofed.Web.Controllers.OAuthController.RateLimitPolicy, context =>
    {
        var perMinute = context.RequestServices.GetRequiredService<IOptions<AppsOptions>>().Value.RequestsPerMinute;
        var client = Studiofed.Web.Middleware.ClientNetwork.Address(context);
        return RateLimitPartition.GetFixedWindowLimiter(client, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, perMinute),
            Window = TimeSpan.FromMinutes(1)
        });
    });
});

// Unhandled errors answer with a problem document carrying the trace id, so a report can be matched to its trace.
builder.Services.AddApiErrors();

builder.Services.AddHealthChecks()
    .AddCheck<PostgresHealthCheck>("postgres", tags: ["ready"])
    .AddCheck<ValkeyHealthCheck>("valkey", tags: ["ready"])
    .AddCheck<StorageHealthCheck>("storage", tags: ["ready"]);

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()
            .WithExposedHeaders(SubmissionKeys.ReplayedHeader, HeaderNames.Link, HeaderNames.RetryAfter));
});

var app = builder.Build();

// Without it every id, link and email would follow the request's Host. Commands that need it check for themselves.
if (command is null && app.Environment.IsProduction() && string.IsNullOrWhiteSpace(app.Services.GetRequiredService<IOptions<FederationOptions>>().Value.PublicBaseUrl))
{
    app.Logger.LogCritical("Set Federation:PublicBaseUrl to this server's public address, such as https://photos.example. If the server has been running without it, give the address its accounts and posts already use, http or https included: other servers know them by it.");
    await app.DisposeAsync();
    return 1;
}

if (app.Services.GetRequiredService<IOptions<RegistrationOptions>>().Value.RequireEmailConfirmation
    && !app.Services.GetRequiredService<IOptions<EmailOptions>>().Value.Enabled)
{
    app.Logger.LogWarning("Registration:RequireEmailConfirmation is on but Email:Enabled is off: new accounts can't be sent a confirmation link, so they're created without one.");
}

var ops = app.Services.GetRequiredService<IOptions<OpsOptions>>().Value;
if (!string.IsNullOrWhiteSpace(ops.ApiToken) && !ops.TokenUsable)
{
    app.Logger.LogWarning("Ops:ApiToken is shorter than {Length} characters or a placeholder, so X-Ops-Token is turned off. Set a long random token (openssl rand -hex 32), or Ops:AllowWeakToken for local development.", OpsOptions.MinTokenLength);
}
else if (ops.TokenUsable && ops.AllowWeakToken && OpsOptions.IsWeak(ops.ApiToken))
{
    app.Logger.LogWarning("Ops:AllowWeakToken is on and Ops:ApiToken is weak. Use this only for local development.");
}

if (!app.Services.GetRequiredService<IOptions<FederationOptions>>().Value.VerifyInboundSignatures)
{
    app.Logger.LogWarning("Federation:VerifyInboundSignatures is off: inbox deliveries are accepted without checking who sent them. Use this only for local testing.");
}

var telemetry = app.Services.GetRequiredService<IOptions<TelemetryOptions>>().Value;
if (telemetry.Browser.Enabled && telemetry.ResolveBrowser(Environment.GetEnvironmentVariable) is null)
{
    app.Logger.LogWarning("Telemetry:Browser:Enabled is on but there's nowhere to send browser traces: set Telemetry:Browser:Endpoint to the collector's OTLP/HTTP traces address, or send traces over http/protobuf.");
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

using (var scope = app.Services.CreateScope())
{
    // The server migrates unless told not to (Database:MigrateOnStartup); the commands always do.
    var migrate = command is not null || app.Services.GetRequiredService<IOptions<DatabaseOptions>>().Value.MigrateOnStartup;
    var seeder = scope.ServiceProvider.GetRequiredService<DataSeeder>();
    await seeder.SeedAsync(migrate);
}

if (command == MigrateCommand)
{
    app.Logger.LogInformation("Database migrated.");
    return 0;
}

if (command is not null)
{
    return command switch
    {
        PixelfedImportCommand.Name => await PixelfedImportCommand.RunAsync(app.Services, commandArgs),
        Studiofed.Web.Commands.FollowAccountsCommand.Name => await Studiofed.Web.Commands.FollowAccountsCommand.RunAsync(app.Services, commandArgs),
        Studiofed.Web.Commands.FetchPostsCommand.Name => await Studiofed.Web.Commands.FetchPostsCommand.RunAsync(app.Services, commandArgs),
        Studiofed.Web.Commands.ImportEmojiCommand.Name => await Studiofed.Web.Commands.ImportEmojiCommand.RunAsync(app.Services, commandArgs),
        Studiofed.Web.Commands.RefreshRemoteProfilesCommand.Name => await Studiofed.Web.Commands.RefreshRemoteProfilesCommand.RunAsync(app.Services, commandArgs),
        Studiofed.Web.Commands.PruneRemoteAccountCommand.Name => await Studiofed.Web.Commands.PruneRemoteAccountCommand.RunAsync(app.Services, commandArgs),
        Studiofed.Web.Commands.RefreshRemotePostsCommand.Name => await Studiofed.Web.Commands.RefreshRemotePostsCommand.RunAsync(app.Services, commandArgs),
        _ => await PixelfedCopyUpdateCommand.RunAsync(app.Services, commandArgs)
    };
}

// Health endpoints are mapped before HTTPS redirection so container probes work over plain HTTP.
app.MapHealthChecks("/api/health/live", new HealthCheckOptions { Predicate = _ => false, ResponseWriter = HealthResponseWriter.WriteAsync });
app.MapHealthChecks("/api/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready"), ResponseWriter = HealthResponseWriter.WriteAsync });

// Before anything reads the client's address (rate limits, logs): only trusted proxies' X-Forwarded-For counts.
app.UseForwardedHeaders(ClientNetwork.ForwardedHeaders(app.Services.GetRequiredService<IOptions<NetworkOptions>>().Value));
app.UseExceptionHandler();
app.UseHttpsRedirection();
app.UseMiddleware<SignatureVerificationMiddleware>();
app.UseCors();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthorization();
app.MapControllers();

app.Run();
return 0;

public partial class Program;
