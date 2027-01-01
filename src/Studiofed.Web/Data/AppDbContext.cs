using System.Diagnostics;
using System.Text.Json;
using Studiofed.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Studiofed.Web.Data;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StampTraceParents();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        StampTraceParents();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    // Outbound activities remember the trace they were queued in, wherever they're queued from, so the delivery
    // worker can continue it.
    private void StampTraceParents()
    {
        if (Activity.Current is not { IdFormat: ActivityIdFormat.W3C } current)
        {
            return;
        }

        foreach (var entry in ChangeTracker.Entries<FederatedActivity>())
        {
            if (entry.State == EntityState.Added && entry.Entity is { Direction: ActivityDirection.Outbound, TraceParent: null } activity)
            {
                activity.TraceParent = current.Id;
            }
        }
    }

    public DbSet<ImagePost> ImagePosts => Set<ImagePost>();
    public DbSet<PostMedia> PostMedia => Set<PostMedia>();
    public DbSet<RemotePost> RemotePosts => Set<RemotePost>();
    public DbSet<RemotePostMedia> RemotePostMedia => Set<RemotePostMedia>();
    public DbSet<LocalUser> LocalUsers => Set<LocalUser>();
    public DbSet<FederatedActivity> FederatedActivities => Set<FederatedActivity>();
    public DbSet<ServerFailure> ServerFailures => Set<ServerFailure>();
    public DbSet<OutgoingEmail> OutgoingEmails => Set<OutgoingEmail>();
    public DbSet<FollowRequest> FollowRequests => Set<FollowRequest>();
    public DbSet<RemoteActor> RemoteActors => Set<RemoteActor>();
    public DbSet<RemoteActorAlias> RemoteActorAliases => Set<RemoteActorAlias>();
    public DbSet<ReplacedActorId> ReplacedActorIds => Set<ReplacedActorId>();
    public DbSet<InstanceKey> InstanceKeys => Set<InstanceKey>();
    public DbSet<RemoteFollow> RemoteFollows => Set<RemoteFollow>();
    public DbSet<BlockedDomain> BlockedDomains => Set<BlockedDomain>();
    public DbSet<LikeActivity> LikeActivities => Set<LikeActivity>();
    public DbSet<RemotePostLike> RemotePostLikes => Set<RemotePostLike>();
    public DbSet<Comment> Comments => Set<Comment>();
    public DbSet<AnnounceActivity> AnnounceActivities => Set<AnnounceActivity>();
    public DbSet<RemoteBoost> RemoteBoosts => Set<RemoteBoost>();
    public DbSet<RemotePostBoost> RemotePostBoosts => Set<RemotePostBoost>();
    public DbSet<LegacyRedirect> LegacyRedirects => Set<LegacyRedirect>();
    public DbSet<DeleteActivity> DeleteActivities => Set<DeleteActivity>();
    public DbSet<UpdateActivity> UpdateActivities => Set<UpdateActivity>();
    public DbSet<UndoActivity> UndoActivities => Set<UndoActivity>();
    public DbSet<DeliveryLog> DeliveryLogs => Set<DeliveryLog>();
    public DbSet<BlockedUser> BlockedUsers => Set<BlockedUser>();
    public DbSet<ModerationReport> ModerationReports => Set<ModerationReport>();
    public DbSet<RelaySubscription> RelaySubscriptions => Set<RelaySubscription>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<RecoveryCode> RecoveryCodes => Set<RecoveryCode>();
    public DbSet<Passkey> Passkeys => Set<Passkey>();
    public DbSet<AuthChallenge> AuthChallenges => Set<AuthChallenge>();
    public DbSet<OAuthApp> OAuthApps => Set<OAuthApp>();
    public DbSet<OAuthCode> OAuthCodes => Set<OAuthCode>();
    public DbSet<AppToken> AppTokens => Set<AppToken>();
    public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();
    public DbSet<SignUp> SignUps => Set<SignUp>();
    public DbSet<SignUpMessage> SignUpMessages => Set<SignUpMessage>();
    public DbSet<Invite> Invites => Set<Invite>();
    public DbSet<Album> Albums => Set<Album>();
    public DbSet<AlbumItem> AlbumItems => Set<AlbumItem>();
    public DbSet<ServerRule> ServerRules => Set<ServerRule>();
    public DbSet<PolicyPage> PolicyPages => Set<PolicyPage>();
    public DbSet<InstanceSetting> InstanceSettings => Set<InstanceSetting>();
    public DbSet<CustomEmoji> CustomEmojis => Set<CustomEmoji>();
    public DbSet<PendingMedia> PendingMedia => Set<PendingMedia>();
    public DbSet<SubmissionKey> SubmissionKeys => Set<SubmissionKey>();
    public DbSet<Announcement> Announcements => Set<Announcement>();
    public DbSet<AnnouncementDismissal> AnnouncementDismissals => Set<AnnouncementDismissal>();

    // Rows that belong to a suspended or deleted account (sessions, follows, invites) are meant to drop out with it.
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        => optionsBuilder.ConfigureWarnings(w => w.Ignore(CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning));

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LocalUser>(entity =>
        {
            entity.Property(x => x.DefaultLicense).HasConversion<string>().HasMaxLength(32);
            MapMentions(entity.Property(x => x.SummaryMentions));
            entity.Property(x => x.Role).HasConversion<string>().HasMaxLength(16);
            entity.Property(x => x.WatermarkPosition).HasConversion<string>().HasMaxLength(16);
            entity.Property(x => x.WatermarkStyle).HasConversion<string>().HasMaxLength(16);
            entity.Property(x => x.WatermarkSize).HasConversion<string>().HasMaxLength(16);
            entity.Property(x => x.PendingEmail).HasMaxLength(320);
            entity.Property(x => x.EmailChangeTokenHash).HasMaxLength(64);
            entity.HasIndex(x => x.EmailChangeTokenHash);
            entity.Property(x => x.RenditionSweepDomain).HasMaxLength(253);
            entity.HasIndex(x => x.Username).IsUnique();
            entity.HasIndex(x => x.Email).IsUnique();
            entity.Property(x => x.Username).HasMaxLength(64);
            entity.Ignore(x => x.IsActive);
            // Two requests racing with one authenticator code: only the first to move the last used step on saves.
            entity.Property(x => x.TotpLastStep).IsConcurrencyToken();
            entity.Property(x => x.LifecycleBaseUrl).HasMaxLength(2048);
            entity.Property(x => x.MovedToUri).HasMaxLength(2048);
            entity.HasIndex(x => x.SuspendedUtc);
            entity.HasIndex(x => x.DeletedUtc);

            // Suspended and deleted accounts drop out of every query, and so does what they posted (the filters
            // below). Code that has to see them (sign-in, the admin list, delivery signing, username checks) asks
            // with IgnoreQueryFilters.
            entity.HasQueryFilter(x => x.SuspendedUtc == null && x.DeletedUtc == null);
        });

        modelBuilder.Entity<ServerRule>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Text).HasMaxLength(PolicyLimits.MaxRuleTextLength).IsRequired();
            entity.Property(x => x.Hint).HasMaxLength(PolicyLimits.MaxRuleHintLength);
            entity.HasIndex(x => x.Position);
        });

        modelBuilder.Entity<InstanceSetting>(entity =>
        {
            entity.HasKey(x => x.Key);
            entity.Property(x => x.Key).HasMaxLength(100);
            entity.Property(x => x.Value).HasMaxLength(2000).IsRequired();
        });

        modelBuilder.Entity<CustomEmoji>(entity =>
        {
            entity.HasIndex(x => new { x.Domain, x.Shortcode }).IsUnique();
            entity.HasIndex(x => x.FetchDueUtc).HasFilter("\"FetchDueUtc\" IS NOT NULL");
            entity.Property(x => x.Shortcode).HasMaxLength(Services.CustomEmojis.MaxRemoteShortcodeLength);
            entity.Property(x => x.Domain).HasMaxLength(255);
            entity.Property(x => x.Category).HasMaxLength(Services.CustomEmojis.MaxCategoryLength);
            entity.Property(x => x.ContentType).HasMaxLength(100);
            entity.Property(x => x.ImageKey).HasMaxLength(100);
            entity.Property(x => x.StaticKey).HasMaxLength(100);
            entity.Property(x => x.RemoteImageUrl).HasMaxLength(2048);
        });

        modelBuilder.Entity<PendingMedia>(entity =>
        {
            entity.HasQueryFilter(x => x.LocalUser != null);
            entity.HasIndex(x => new { x.LocalUserId, x.CreatedUtc });
            entity.Property(x => x.ObjectKey).HasMaxLength(500);
            entity.Property(x => x.ContentType).HasMaxLength(100);
            entity.Property(x => x.FileName).HasMaxLength(255);
            entity.Property(x => x.Description).HasMaxLength(PostLimits.MaxAltTextLength);
            entity.Property(x => x.BlurHash).HasMaxLength(100);
            // Of two posts taking the same upload at once, only the first is saved.
            entity.Property(x => x.PostedUtc).IsConcurrencyToken();
            entity.HasOne(x => x.LocalUser).WithMany().HasForeignKey(x => x.LocalUserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SubmissionKey>(entity =>
        {
            entity.HasKey(x => new { x.LocalUserId, x.Key });
            entity.HasQueryFilter(x => x.LocalUser != null);
            entity.HasIndex(x => x.CreatedUtc);
            entity.Property(x => x.Key).HasMaxLength(SubmissionKey.MaxLength);
            entity.HasOne(x => x.LocalUser).WithMany().HasForeignKey(x => x.LocalUserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Announcement>(entity =>
        {
            entity.Property(x => x.Markdown).HasMaxLength(AnnouncementLimits.MaxLength).IsRequired();
            entity.Property(x => x.Audience).HasConversion<string>().HasMaxLength(16);
        });

        modelBuilder.Entity<AnnouncementDismissal>(entity =>
        {
            entity.HasKey(x => new { x.AnnouncementId, x.LocalUserId });
            entity.HasQueryFilter(x => x.LocalUser != null);
            entity.HasIndex(x => x.LocalUserId);
            entity.HasOne(x => x.Announcement).WithMany().HasForeignKey(x => x.AnnouncementId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.LocalUser).WithMany().HasForeignKey(x => x.LocalUserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PolicyPage>(entity =>
        {
            entity.HasKey(x => x.Slug);
            entity.Property(x => x.Slug).HasMaxLength(32);
            entity.Property(x => x.Markdown).HasMaxLength(PolicyLimits.MaxPageLength).IsRequired();
            entity.Property(x => x.Changelog).HasMaxLength(PolicyLimits.MaxChangelogLength);
        });

        modelBuilder.Entity<Album>(entity =>
        {
            // Hidden with its owner, like the owner's posts.
            entity.HasQueryFilter(x => x.Owner != null);
            entity.Property(x => x.Title).HasMaxLength(AlbumLimits.MaxTitleLength);
            entity.Property(x => x.Description).HasMaxLength(AlbumLimits.MaxDescriptionLength);
            entity.Property(x => x.Kind).HasConversion<string>().HasMaxLength(16);
            entity.HasIndex(x => new { x.OwnerId, x.CreatedUtc });
            entity.HasIndex(x => x.ImportedFrom).IsUnique();
            entity.Property(x => x.ImportedFrom).HasMaxLength(2048);
            entity.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(x => x.Items).WithOne().HasForeignKey(x => x.AlbumId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AlbumItem>(entity =>
        {
            entity.HasIndex(x => new { x.AlbumId, x.PostId }).IsUnique();
            entity.HasIndex(x => new { x.AlbumId, x.Position });
            entity.HasIndex(x => x.PostId);
            entity.HasOne(x => x.Post).WithMany().HasForeignKey(x => x.PostId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OAuthApp>(entity =>
        {
            entity.HasIndex(x => x.ClientId).IsUnique();
            entity.Property(x => x.ClientId).HasMaxLength(64);
            entity.Property(x => x.ClientSecretHash).HasMaxLength(64);
            entity.Property(x => x.Name).HasMaxLength(100);
            entity.Property(x => x.Website).HasMaxLength(2000);
            entity.Property(x => x.Scopes).HasMaxLength(500);
        });

        modelBuilder.Entity<OAuthCode>(entity =>
        {
            entity.HasIndex(x => x.CodeHash).IsUnique();
            entity.Property(x => x.CodeHash).HasMaxLength(64);
            entity.Property(x => x.RedirectUri).HasMaxLength(2000);
            entity.Property(x => x.Scopes).HasMaxLength(500);
            entity.Property(x => x.CodeChallenge).HasMaxLength(128);
            entity.HasOne(x => x.App).WithMany().HasForeignKey(x => x.AppId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<LocalUser>().WithMany().HasForeignKey(x => x.LocalUserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AppToken>(entity =>
        {
            entity.HasIndex(x => x.AccessTokenHash).IsUnique();
            entity.HasIndex(x => x.RefreshTokenHash).IsUnique();
            entity.HasIndex(x => new { x.LocalUserId, x.AppId });
            entity.HasIndex(x => x.GrantId);
            entity.Property(x => x.AccessTokenHash).HasMaxLength(64);
            entity.Property(x => x.RefreshTokenHash).HasMaxLength(64);
            entity.Property(x => x.Name).HasMaxLength(100);
            entity.Property(x => x.Scopes).HasMaxLength(500);
            entity.HasOne(x => x.App).WithMany().HasForeignKey(x => x.AppId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<LocalUser>().WithMany().HasForeignKey(x => x.LocalUserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RecoveryCode>(entity =>
        {
            // Two requests racing with one code: only the first to mark it used saves.
            entity.Property(x => x.UsedUtc).IsConcurrencyToken();
            entity.HasQueryFilter(x => x.LocalUser != null);
            entity.HasIndex(x => x.LocalUserId);
            entity.HasOne(x => x.LocalUser).WithMany().HasForeignKey(x => x.LocalUserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Passkey>(entity =>
        {
            // A suspended or deleted account's passkeys don't sign anyone in.
            entity.HasQueryFilter(x => x.LocalUser != null);
            entity.HasIndex(x => x.CredentialId).IsUnique();
            entity.HasIndex(x => x.LocalUserId);
            entity.HasOne(x => x.LocalUser).WithMany().HasForeignKey(x => x.LocalUserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AuthChallenge>(entity =>
        {
            entity.HasIndex(x => x.TokenHash).IsUnique();
            entity.HasIndex(x => x.ExpiresUtc);
            entity.HasIndex(x => new { x.LocalUserId, x.CreatedUtc });
            entity.Property(x => x.BoundTo).HasMaxLength(64);
        });

        modelBuilder.Entity<UserSession>(entity =>
        {
            entity.HasIndex(x => x.TokenHash).IsUnique();
            entity.HasIndex(x => x.ExpiresUtc);
            entity.HasOne(x => x.LocalUser)
                .WithMany()
                .HasForeignKey(x => x.LocalUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SignUp>(entity =>
        {
            entity.Property(x => x.Username).HasMaxLength(64);
            entity.Property(x => x.NormalizedUsername).HasMaxLength(64);
            entity.Property(x => x.Email).HasMaxLength(320);
            entity.Property(x => x.Reason).HasMaxLength(SignUpLimits.MaxReasonLength);
            entity.Property(x => x.State).HasConversion<string>().HasMaxLength(16);
            entity.Property(x => x.ConfirmationTokenHash).HasMaxLength(64);
            entity.Property(x => x.ReplyTokenHash).HasMaxLength(64);
            entity.HasIndex(x => x.NormalizedUsername).IsUnique();
            entity.HasIndex(x => x.Email).IsUnique();
            entity.HasIndex(x => x.ConfirmationTokenHash).IsUnique();
            entity.HasIndex(x => x.ReplyTokenHash).IsUnique();
            entity.HasIndex(x => x.CreatedUtc);
            entity.HasOne(x => x.Invite).WithMany().HasForeignKey(x => x.InviteId).OnDelete(DeleteBehavior.SetNull);
            entity.HasMany(x => x.Messages).WithOne().HasForeignKey(x => x.SignUpId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SignUpMessage>(entity =>
        {
            entity.Property(x => x.Text).HasMaxLength(SignUpLimits.MaxMessageLength);
            entity.Property(x => x.AuthorUsername).HasMaxLength(64);
            entity.HasIndex(x => new { x.SignUpId, x.CreatedUtc });
        });

        modelBuilder.Entity<Invite>(entity =>
        {
            entity.Property(x => x.Code).HasMaxLength(16);
            entity.Property(x => x.Comment).HasMaxLength(SignUpLimits.MaxInviteCommentLength);
            entity.HasIndex(x => x.Code).IsUnique();
            entity.HasIndex(x => x.CreatedById);
            entity.HasOne(x => x.CreatedBy).WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PasswordResetToken>(entity =>
        {
            entity.HasIndex(x => x.TokenHash).IsUnique();
            entity.HasIndex(x => x.ExpiresUtc);
            entity.HasOne(x => x.LocalUser)
                .WithMany()
                .HasForeignKey(x => x.LocalUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RemotePost>(entity =>
        {
            entity.Property(x => x.License).HasConversion<string>().HasMaxLength(32);
            MapMentions(entity.Property(x => x.Mentions));
            entity.HasIndex(x => x.Uri).IsUnique();
            entity.HasIndex(x => new { x.RemoteActorId, x.PublishedUtc });
            entity.HasIndex(x => x.PublishedUtc);
            entity.Property(x => x.PendingMedia)
                .HasColumnType("jsonb")
                .HasConversion(
                    media => JsonSerializer.Serialize(media, (JsonSerializerOptions?)null),
                    json => JsonSerializer.Deserialize<List<PendingAttachment>>(json, (JsonSerializerOptions?)null),
                    new ValueComparer<List<PendingAttachment>?>((a, b) => a == b || (a != null && b != null && a.SequenceEqual(b)), list => list == null ? 0 : list.Count, list => list == null ? null : list.ToList()));
            entity.HasIndex(x => x.MediaCheckUtc).HasFilter("\"MediaCheckUtc\" IS NOT NULL");
            // Pruning relayed posts past retention.
            entity.HasIndex(x => x.RelayedUtc);
            entity.Property(x => x.Visibility).HasConversion<string>();
            entity.Ignore(x => x.Ordered);
            entity.Ignore(x => x.Cover);
            entity.HasOne(x => x.RemoteActor)
                .WithMany()
                .HasForeignKey(x => x.RemoteActorId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(x => x.Media)
                .WithOne()
                .HasForeignKey(x => x.RemotePostId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RemotePostMedia>(entity =>
        {
            entity.HasIndex(x => new { x.RemotePostId, x.Position });
            entity.Property(x => x.Kind).HasConversion<string>();
        });

        modelBuilder.Entity<PostMedia>(entity =>
        {
            entity.HasIndex(x => new { x.PostId, x.Position });
            entity.Property(x => x.Exif)
                .HasColumnType("jsonb")
                .HasConversion(
                    exif => JsonSerializer.Serialize(exif, (JsonSerializerOptions?)null),
                    json => JsonSerializer.Deserialize<PhotoExif>(json, (JsonSerializerOptions?)null),
                    new ValueComparer<PhotoExif?>((a, b) => Equals(a, b), exif => exif == null ? 0 : exif.GetHashCode(), exif => exif));
        });

        modelBuilder.Entity<ImagePost>(entity =>
        {
            // LocalUser's own filter applies to the join, so a post by a suspended or deleted account has no owner here.
            entity.HasQueryFilter(x => x.Owner != null);
            entity.Property(x => x.License).HasConversion<string>().HasMaxLength(32);
            entity.HasIndex(x => x.CreatedUtc);
            entity.HasIndex(x => x.LegacyUri).IsUnique();
            entity.Property(x => x.LegacyUri).HasMaxLength(2048);
            entity.HasIndex(x => x.ImportedFrom).IsUnique();
            entity.Property(x => x.ImportedFrom).HasMaxLength(2048);
            entity.Property(x => x.ContentWarning).HasMaxLength(PostLimits.MaxContentWarningLength);
            MapMentions(entity.Property(x => x.Mentions));
            entity.Ignore(x => x.Ordered);
            entity.Ignore(x => x.Cover);
            entity.HasMany(x => x.Media)
                .WithOne()
                .HasForeignKey(x => x.PostId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.Owner)
                .WithMany(x => x.Posts)
                .HasForeignKey(x => x.OwnerId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FederatedActivity>(entity =>
        {
            entity.HasIndex(x => x.ActivityId).IsUnique();
            entity.HasIndex(x => new { x.Direction, x.DeliveryStatus, x.CreatedUtc });
            entity.Property(x => x.TraceParent).HasMaxLength(64);
            // Its index is on an expression, so it's in the migration that added it.
            entity.Property(x => x.ObjectKey).HasMaxLength(512);
        });

        modelBuilder.Entity<OutgoingEmail>(entity =>
        {
            entity.HasIndex(x => new { x.Bulk, x.NextAttemptUtc });
            entity.HasIndex(x => x.Topic).HasFilter("\"Topic\" IS NOT NULL");
            entity.Property(x => x.Topic).HasMaxLength(200);
            entity.Property(x => x.Recipient).HasMaxLength(320);
            entity.Property(x => x.LastError).HasMaxLength(200);
        });

        modelBuilder.Entity<ServerFailure>(entity =>
        {
            entity.HasKey(x => x.Host);
            entity.Property(x => x.Host).HasMaxLength(300);
        });

        modelBuilder.Entity<FollowRequest>(entity =>
        {
            entity.HasIndex(x => new { x.LocalUserId, x.RemoteActorId }).IsUnique();
            entity.HasOne(x => x.LocalUser)
                .WithMany()
                .HasForeignKey(x => x.LocalUserId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.FollowerUser)
                .WithMany()
                .HasForeignKey(x => x.FollowerUserId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(x => x.FollowerUserId);
        });

        modelBuilder.Entity<RemoteActor>(entity =>
        {
            MapMentions(entity.Property(x => x.SummaryMentions));
            entity.HasIndex(x => x.Uri).IsUnique();
            entity.HasIndex(x => x.PublicKeyId);
            entity.HasIndex(x => new { x.Username, x.Domain });
            entity.Property(x => x.Uri).HasMaxLength(2048);
            entity.Property(x => x.Username).HasMaxLength(256);
            entity.Property(x => x.Domain).HasMaxLength(256);
            entity.Property(x => x.OutboxUrl).HasMaxLength(2048);
            entity.Property(x => x.MovedToUri).HasMaxLength(2048);
            entity.Ignore(x => x.Handle);
        });

        modelBuilder.Entity<RemoteActorAlias>(entity =>
        {
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.HasOne(x => x.RemoteActor)
                .WithMany()
                .HasForeignKey(x => x.RemoteActorId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ReplacedActorId>(entity =>
        {
            entity.HasKey(x => x.OldUri);
            entity.HasIndex(x => x.DueUtc);
            entity.Property(x => x.OldUri).HasMaxLength(2048);
            entity.Property(x => x.NewUri).HasMaxLength(2048);
        });

        modelBuilder.Entity<RemoteBoost>(entity =>
        {
            entity.HasIndex(x => x.ActivityId).IsUnique();
            entity.HasIndex(x => new { x.RemotePostId, x.BoosterId }).IsUnique();
            entity.HasIndex(x => new { x.BoosterId, x.BoostedUtc });
            entity.Property(x => x.ActivityId).HasMaxLength(2048);
            entity.HasOne(x => x.RemotePost)
                .WithMany()
                .HasForeignKey(x => x.RemotePostId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.Booster)
                .WithMany()
                .HasForeignKey(x => x.BoosterId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InstanceKey>(entity =>
        {
            entity.Property(x => x.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<RemoteFollow>(entity =>
        {
            entity.HasIndex(x => new { x.LocalUserId, x.RemoteActorId }).IsUnique();
            entity.HasIndex(x => x.FollowActivityId);
            entity.HasOne(x => x.LocalUser).WithMany().HasForeignKey(x => x.LocalUserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.RemoteActor).WithMany().HasForeignKey(x => x.RemoteActorId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BlockedDomain>(entity =>
        {
            entity.HasIndex(x => x.Domain).IsUnique();
            entity.Property(x => x.Domain).HasMaxLength(255);
        });

        modelBuilder.Entity<BlockedUser>(entity =>
        {
            entity.HasIndex(x => x.RemoteActorId).IsUnique();
        });

        modelBuilder.Entity<ModerationReport>(entity =>
        {
            entity.HasIndex(x => new { x.Status, x.CreatedUtc });
        });

        modelBuilder.Entity<RelaySubscription>(entity =>
        {
            entity.HasIndex(x => x.RelayActorId).IsUnique();
            entity.HasIndex(x => x.FollowActivityId).IsUnique();
            entity.HasIndex(x => x.CreatedUtc);
            entity.Property(x => x.FollowActivityId).HasMaxLength(2048);
        });

        // Phase 2: Activity models with foreign keys to posts
        modelBuilder.Entity<LikeActivity>(entity =>
        {
            // LocalUser's own filter applies to the join, so a suspended or deleted author comes back as a null navigation.
            entity.HasQueryFilter(x => x.LocalUserId == null || x.LocalUser != null);
            entity.HasIndex(x => x.ActivityId).IsUnique();
            // Nulls are distinct in Postgres, so each index only constrains the likes that set its column.
            entity.HasIndex(x => new { x.PostId, x.RemoteActorId }).IsUnique();
            entity.HasIndex(x => new { x.PostId, x.LocalUserId }).IsUnique();
            entity.HasIndex(x => x.RemoteActorId);
            entity.HasOne(x => x.Post)
                .WithMany()
                .HasForeignKey(x => x.PostId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.LocalUser)
                .WithMany()
                .HasForeignKey(x => x.LocalUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<LegacyRedirect>(entity =>
        {
            entity.HasKey(x => x.Path);
            entity.Property(x => x.Path).HasMaxLength(1024);
            entity.Property(x => x.Location).HasMaxLength(2048);
        });

        modelBuilder.Entity<Comment>(entity =>
        {
            // LocalUser's own filter applies to the join, so a suspended or deleted author comes back as a null navigation.
            entity.HasQueryFilter(x => x.LocalUserId == null || x.LocalUser != null);
            entity.HasIndex(x => x.Uri).IsUnique();
            entity.HasIndex(x => new { x.PostId, x.CreatedUtc });
            entity.HasIndex(x => new { x.RemotePostId, x.CreatedUtc });
            entity.HasIndex(x => x.RemoteActorId);
            entity.Property(x => x.Uri).HasMaxLength(2048);
            entity.Property(x => x.Content).HasMaxLength(PostLimits.RemoteCommentLength);
            MapMentions(entity.Property(x => x.Mentions));
            entity.Property(x => x.Visibility).HasConversion<string>().HasMaxLength(20);
            entity.Property(x => x.ContentWarning).HasMaxLength(PostLimits.MaxContentWarningLength);
            entity.HasOne(x => x.Post)
                .WithMany()
                .HasForeignKey(x => x.PostId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.RemotePost)
                .WithMany()
                .HasForeignKey(x => x.RemotePostId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.LocalUser)
                .WithMany()
                .HasForeignKey(x => x.LocalUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RemotePostLike>(entity =>
        {
            entity.HasQueryFilter(x => x.LocalUser != null);
            entity.HasIndex(x => new { x.RemotePostId, x.LocalUserId }).IsUnique();
            entity.HasIndex(x => x.LocalUserId);
            entity.HasOne(x => x.RemotePost)
                .WithMany()
                .HasForeignKey(x => x.RemotePostId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.LocalUser)
                .WithMany()
                .HasForeignKey(x => x.LocalUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AnnounceActivity>(entity =>
        {
            // As with likes, a suspended or deleted local booster's boosts drop out of every query.
            entity.HasQueryFilter(x => x.LocalUserId == null || x.LocalUser != null);
            entity.HasIndex(x => x.ActivityId).IsUnique();
            // Nulls are distinct in Postgres, so each index only constrains the boosts that set its column.
            entity.HasIndex(x => new { x.PostId, x.RemoteActorId }).IsUnique();
            entity.HasIndex(x => new { x.PostId, x.LocalUserId }).IsUnique();
            entity.HasIndex(x => new { x.LocalUserId, x.CreatedUtc });
            entity.HasIndex(x => x.RemoteActorId);
            entity.HasOne(x => x.Post)
                .WithMany()
                .HasForeignKey(x => x.PostId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.LocalUser)
                .WithMany()
                .HasForeignKey(x => x.LocalUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RemotePostBoost>(entity =>
        {
            entity.HasQueryFilter(x => x.LocalUser != null);
            entity.HasIndex(x => x.ActivityId).IsUnique();
            entity.HasIndex(x => new { x.RemotePostId, x.LocalUserId }).IsUnique();
            entity.HasIndex(x => new { x.LocalUserId, x.CreatedUtc });
            entity.HasOne(x => x.RemotePost)
                .WithMany()
                .HasForeignKey(x => x.RemotePostId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.LocalUser)
                .WithMany()
                .HasForeignKey(x => x.LocalUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DeleteActivity>(entity =>
        {
            entity.HasIndex(x => x.ActivityId).IsUnique();
            entity.HasOne(x => x.Post)
                .WithMany()
                .HasForeignKey(x => x.PostId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<UpdateActivity>(entity =>
        {
            entity.HasIndex(x => x.ActivityId).IsUnique();
            entity.HasOne(x => x.Post)
                .WithMany()
                .HasForeignKey(x => x.PostId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<UndoActivity>(entity =>
        {
            entity.HasIndex(x => x.ActivityId).IsUnique();
            entity.HasOne(x => x.Post)
                .WithMany()
                .HasForeignKey(x => x.PostId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        // Phase 3: Delivery tracking
        modelBuilder.Entity<DeliveryLog>(entity =>
        {
            entity.HasIndex(x => x.FederatedActivityId);
            entity.HasIndex(x => x.AttemptedUtc);
            entity.HasIndex(x => new { x.Success, x.AttemptedUtc });
            entity.HasOne(x => x.FederatedActivity)
                .WithMany(x => x.DeliveryLogs)
                .HasForeignKey(x => x.FederatedActivityId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static void MapMentions(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<List<PostMention>> property)
        => property
            .HasColumnType("jsonb")
            .HasDefaultValueSql("'[]'::jsonb")
            .HasConversion(
                mentions => JsonSerializer.Serialize(mentions, (JsonSerializerOptions?)null),
                json => JsonSerializer.Deserialize<List<PostMention>>(json, (JsonSerializerOptions?)null) ?? new List<PostMention>(),
                new ValueComparer<List<PostMention>>((a, b) => a!.SequenceEqual(b!), list => list.Count, list => list.ToList()));
}
