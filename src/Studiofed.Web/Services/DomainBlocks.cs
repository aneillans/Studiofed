using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>A domain block as staff make it, one at a time or as a row of an imported list.</summary>
public sealed record DomainBlockEdit(
    string? Domain,
    DomainBlockSeverity Severity = DomainBlockSeverity.Suspend,
    string? Reason = null,
    string? PublicComment = null,
    bool RejectMedia = false,
    bool RejectReports = false,
    bool Obfuscate = false);

/// <summary>What an import did: how many blocks it added, the domains already covered by a block, and the rows it couldn't read.</summary>
public sealed record DomainBlockImportResult(int Imported, IReadOnlyList<string> Existing, IReadOnlyList<string> Invalid);

/// <summary>A block an import would add, with how many follows to and from people here a suspension would end.</summary>
public sealed record DomainBlockPreviewRow(string Domain, string Severity, string PublicComment, bool RejectMedia, bool RejectReports, bool Obfuscate, int Followers, int Following);

/// <summary>What an import would do: the blocks it would add, the domains already covered by a block, and the rows it can't read.</summary>
public sealed record DomainBlockPreview(IReadOnlyList<DomainBlockPreviewRow> Blocks, IReadOnlyList<string> Existing, IReadOnlyList<string> Invalid);

/// <summary>One entry of the public list of blocked servers, as Mastodon's <c>/api/v1/instance/domain_blocks</c> gives it.</summary>
public sealed record PublicDomainBlock(string Domain, string Severity, string? Comment);

/// <summary>A block as staff see it. Severity is written as Mastodon writes it: suspend, silence or noop.</summary>
public sealed record DomainBlockView(
    Guid Id,
    string Domain,
    string Severity,
    string Reason,
    string PublicComment,
    bool RejectMedia,
    bool RejectReports,
    bool Obfuscate,
    bool Purged,
    DateTimeOffset CreatedUtc)
{
    public static DomainBlockView From(BlockedDomain block) => new(
        block.Id,
        block.Domain,
        block.Severity.ToString().ToLowerInvariant(),
        block.Reason,
        block.PublicComment,
        block.RejectMedia,
        block.RejectReports,
        block.Obfuscate,
        block.PurgedUtc is not null,
        block.CreatedUtc);
}

/// <summary>Who sees the list of blocked servers, and who sees the reasons: Mastodon's <c>show_domain_blocks</c> values.</summary>
public static class DomainBlockVisibility
{
    public const string Disabled = "disabled";
    public const string Users = "users";
    public const string All = "all";

    public static bool IsKnown(string? value) => value is Disabled or Users or All;

    public static bool Allows(string value, bool signedIn) => value == All || (value == Users && signedIn);
}

public sealed record DomainBlockSettings(string Show, string ShowRationale);

/// <summary>
/// Server-wide domain blocks, as on Mastodon. A block covers the domain and its subdomains, and the most specific one
/// for a host applies. Suspending a server refuses everything from it, and a queued purge (<see cref="RunDueAsync"/>)
/// removes what is kept from it: its posts, boosts, comments, likes and follows, rejecting its follows of people here
/// and undoing theirs of it. Lifting a block doesn't bring any of that back.
/// </summary>
public sealed class DomainBlocks(AppDbContext db, IActivityPubService activityPub, ILocalBoosts boosts, PublicUrls urls, ILogger<DomainBlocks> logger, CustomEmojis? emojis = null)
{
    /// <summary>Mastodon's limit on the rows of an imported list.</summary>
    public const int MaxImportRows = 20_000;

    public const int MaxCommentLength = 1_000;

    private const int PageSize = 200;

    /// <summary>
    /// The host a domain, URL or actor id names, lower case and in ASCII (punycode), or null if it isn't a valid host
    /// name.
    /// </summary>
    public static string? NormalizeDomain(string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Contains("://", StringComparison.Ordinal))
        {
            text = Uri.TryCreate(text, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;
        }

        text = text.TrimEnd('.');
        if (text.Length == 0 || text.Length > 253)
        {
            return null;
        }

        try
        {
            text = new IdnMapping().GetAscii(text).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }

        return Uri.CheckHostName(text) == UriHostNameType.Dns ? text : null;
    }

    /// <summary>The host and each domain above it: a.b.example.com, b.example.com, example.com, com.</summary>
    public static IReadOnlyList<string> Variants(string host)
    {
        var segments = host.Split('.');
        return [.. Enumerable.Range(0, segments.Length).Select(i => string.Join('.', segments[i..]))];
    }

    /// <summary>The block that applies to a host (or the host of a URL): the one for the longest domain covering it.</summary>
    public static async Task<BlockedDomain?> RuleForAsync(AppDbContext db, string? hostOrUri, CancellationToken cancellationToken = default)
    {
        if (NormalizeDomain(hostOrUri) is not { } host)
        {
            return null;
        }

        var variants = Variants(host);
        // Compared in lower case, as blocks were before domains were normalized when saved.
        var rules = await db.BlockedDomains.AsNoTracking().Where(x => variants.Contains(x.Domain.ToLower())).ToListAsync(cancellationToken);
        return rules.OrderByDescending(x => x.Domain.Length).FirstOrDefault();
    }

    /// <summary>Whether the server a host or URL names is suspended here.</summary>
    public static async Task<bool> IsSuspendedAsync(AppDbContext db, string? hostOrUri, CancellationToken cancellationToken = default)
        => (await RuleForAsync(db, hostOrUri, cancellationToken))?.Severity == DomainBlockSeverity.Suspend;

    /// <summary>
    /// Marks the posts whose author's server is blocked with reject media, so responses leave their images out and link
    /// to the original instead (Studiofed never copies remote images, so this is what not downloading them means here).
    /// </summary>
    public static async Task HideRejectedMediaAsync(AppDbContext db, IEnumerable<RemotePost?> posts, CancellationToken cancellationToken = default)
    {
        var list = posts.OfType<RemotePost>().Where(x => x.RemoteActor is not null).ToList();
        var hosts = list.Select(x => x.RemoteActor!.Domain.ToLowerInvariant()).Distinct().ToList();
        if (hosts.Count == 0)
        {
            return;
        }

        var variants = hosts.SelectMany(Variants).Distinct().ToList();
        var rules = await db.BlockedDomains.AsNoTracking().Where(x => variants.Contains(x.Domain.ToLower())).ToListAsync(cancellationToken);
        if (rules.Count == 0)
        {
            return;
        }

        var hidden = hosts
            .Where(host => Variants(host).Select(v => rules.FirstOrDefault(r => r.Domain.Equals(v, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(r => r is not null)?.RejectMedia == true)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var post in list)
        {
            post.MediaHidden = hidden.Contains(post.RemoteActor!.Domain.ToLowerInvariant());
        }
    }

    /// <summary>
    /// Mastodon's masking for a block marked to obfuscate: the first and last quarter of the domain and its dots stay,
    /// the rest become asterisks.
    /// </summary>
    public static string Obfuscate(string domain)
    {
        var visible = domain.Length / 4;
        var chars = domain.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (i > visible && i < chars.Length - visible && chars[i] != '.')
            {
                chars[i] = '*';
            }
        }

        return new string(chars);
    }

    public static string? Validate(DomainBlockEdit edit)
    {
        if (NormalizeDomain(edit.Domain) is null)
        {
            return "Enter a valid domain, such as example.com.";
        }

        if (!Enum.IsDefined(edit.Severity))
        {
            return "Unknown severity.";
        }

        return (edit.Reason?.Length ?? 0) > MaxCommentLength || (edit.PublicComment?.Length ?? 0) > MaxCommentLength
            ? $"Comments can be at most {MaxCommentLength} characters."
            : null;
    }

    /// <summary>Blocks a domain. A suspension's purge is queued. Null with an error if the edit is invalid or the domain already has a block.</summary>
    public async Task<(BlockedDomain? Block, string? Error)> AddAsync(DomainBlockEdit edit, string? baseUrl, CancellationToken cancellationToken = default)
    {
        if (Validate(edit) is { } error)
        {
            return (null, error);
        }

        var domain = NormalizeDomain(edit.Domain)!;
        if (await db.BlockedDomains.AnyAsync(x => x.Domain.ToLower() == domain, cancellationToken))
        {
            return (null, $"{domain} is already blocked.");
        }

        var block = New(domain, edit, edit.Reason, baseUrl);
        db.BlockedDomains.Add(block);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Blocked {Domain} ({Severity})", domain, block.Severity);
        return (block, null);
    }

    // A list read but not saved: the blocks it would add, the domains a block already covers and the rows it couldn't read.
    private sealed record ReadList(List<BlockedDomain> Blocks, List<string> Existing, List<string> Invalid);

    // In Mastodon's format: the CSV its admins export (#domain,#severity,#reject_media,#reject_reports,#public_comment,
    // #obfuscate), or a plain list of domains, one per line. As on Mastodon, a row without a severity suspends, a domain
    // already covered by a block is skipped, and each block's private note says where it came from. Importing, an earlier
    // row's block counts too. A preview compares only with the blocks there are, as nobody has chosen the rows yet.
    private async Task<(ReadList? List, string? Error)> ReadAsync(string csv, string? source, string? baseUrl, IReadOnlySet<string>? only, bool preview, CancellationToken cancellationToken)
    {
        var rows = ParseCsv(csv);
        if (rows.Count == 0)
        {
            return (null, "The file has no domains in it.");
        }

        // A file whose first column isn't #domain is a plain list: its first line is a domain, not a header.
        var header = rows[0].Count > 0 && rows[0][0].Trim() == "#domain" ? rows[0].Select(x => x.Trim()).ToList() : null;
        var data = header is null ? rows : rows.Skip(1).ToList();
        if (data.Count > MaxImportRows)
        {
            return (null, $"An import can have at most {MaxImportRows} rows.");
        }

        var note = $"Imported from {(string.IsNullOrWhiteSpace(source) ? "a list" : source.Trim())} on {DateTimeOffset.UtcNow:yyyy-MM-dd}";
        var list = new ReadList([], [], []);
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blocked = (await db.BlockedDomains.Select(x => x.Domain).ToListAsync(cancellationToken)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in data)
        {
            string? Cell(string name)
            {
                if (header is null)
                {
                    return name == "#domain" && row.Count > 0 ? row[0] : null;
                }

                var index = header.IndexOf(name);
                return index >= 0 && index < row.Count ? row[index] : null;
            }

            var raw = Cell("#domain")?.Trim() ?? string.Empty;
            var severity = ParseSeverity(Cell("#severity"));
            var domain = NormalizeDomain(raw);
            if (domain is null || severity is null)
            {
                list.Invalid.Add(raw.Length == 0 ? "(empty domain)" : raw);
                continue;
            }

            if (only?.Contains(domain) == false)
            {
                continue;
            }

            if (Variants(domain).Any(blocked.Contains))
            {
                list.Existing.Add(domain);
                continue;
            }

            if (!listed.Add(domain))
            {
                continue;
            }

            var comment = Cell("#public_comment")?.Trim();
            list.Blocks.Add(New(domain, new DomainBlockEdit(
                domain,
                severity.Value,
                PublicComment: comment?.Length > MaxCommentLength ? comment[..MaxCommentLength] : comment,
                RejectMedia: ParseBool(Cell("#reject_media")),
                RejectReports: ParseBool(Cell("#reject_reports")),
                Obfuscate: ParseBool(Cell("#obfuscate"))), note, baseUrl));
            if (!preview)
            {
                blocked.Add(domain);
            }
        }

        return (list, null);
    }

    /// <summary>
    /// What importing a list would do, saving nothing. The servers people here follow, or are followed from, come first:
    /// suspending those ends the follows.
    /// </summary>
    public async Task<(DomainBlockPreview? Preview, string? Error)> PreviewImportAsync(string csv, CancellationToken cancellationToken = default)
    {
        var (list, error) = await ReadAsync(csv, source: null, baseUrl: null, only: null, preview: true, cancellationToken);
        if (list is null)
        {
            return (null, error);
        }

        var followers = await CountByDomainAsync(db.FollowRequests
            .Where(x => x.FollowerUserId == null && x.Approved && !x.Rejected)
            .Join(db.RemoteActors, x => x.RemoteActorId, x => x.Uri, (_, actor) => actor.Domain.ToLower()));
        var following = await CountByDomainAsync(db.RemoteFollows
            .Where(x => x.State == RemoteFollowState.Accepted)
            .Select(x => x.RemoteActor!.Domain.ToLower()));
        return (new DomainBlockPreview(
            [.. list.Blocks
                .Select(x => new DomainBlockPreviewRow(x.Domain, x.Severity.ToString().ToLowerInvariant(), x.PublicComment, x.RejectMedia, x.RejectReports, x.Obfuscate, followers.GetValueOrDefault(x.Domain), following.GetValueOrDefault(x.Domain)))
                .OrderByDescending(x => x.Followers + x.Following > 0)],
            list.Existing,
            list.Invalid), null);

        // Counted for each domain above a server too, as a block covers its subdomains.
        async Task<Dictionary<string, int>> CountByDomainAsync(IQueryable<string> domains)
        {
            Dictionary<string, int> counts = [];
            foreach (var host in await domains.GroupBy(x => x).Select(x => new { x.Key, Count = x.Count() }).ToListAsync(cancellationToken))
            {
                foreach (var domain in Variants(host.Key))
                {
                    counts[domain] = counts.GetValueOrDefault(domain) + host.Count;
                }
            }

            return counts;
        }
    }

    /// <summary>
    /// Imports a list in Mastodon's CSV format, or a plain list of domains: all of it, or only the
    /// <paramref name="domains"/> chosen from <see cref="PreviewImportAsync"/>.
    /// </summary>
    public async Task<(DomainBlockImportResult? Result, string? Error)> ImportAsync(string csv, string? source, string? baseUrl, IReadOnlyCollection<string>? domains = null, CancellationToken cancellationToken = default)
    {
        var (list, error) = await ReadAsync(csv, source, baseUrl, domains?.ToHashSet(StringComparer.OrdinalIgnoreCase), preview: false, cancellationToken);
        if (list is null)
        {
            return (null, error);
        }

        db.BlockedDomains.AddRange(list.Blocks);
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Imported {Imported} domain blocks from {Source} ({Existing} already blocked, {Invalid} invalid)", list.Blocks.Count, source, list.Existing.Count, list.Invalid.Count);
        return (new DomainBlockImportResult(list.Blocks.Count, list.Existing, list.Invalid), null);
    }

    public async Task<bool> RemoveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var block = await db.BlockedDomains.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (block is null)
        {
            return false;
        }

        db.BlockedDomains.Remove(block);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Lifted the block of {Domain}", block.Domain);
        return true;
    }

    public async Task<DomainBlockSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        var stored = await db.InstanceSettings.AsNoTracking()
            .Where(x => x.Key == InstanceSettingKeys.DomainBlocksShow || x.Key == InstanceSettingKeys.DomainBlocksShowRationale)
            .ToDictionaryAsync(x => x.Key, x => x.Value, cancellationToken);
        string Get(string key) => stored.TryGetValue(key, out var value) && DomainBlockVisibility.IsKnown(value) ? value : DomainBlockVisibility.Disabled;
        return new DomainBlockSettings(Get(InstanceSettingKeys.DomainBlocksShow), Get(InstanceSettingKeys.DomainBlocksShowRationale));
    }

    public async Task<string?> SaveSettingsAsync(DomainBlockSettings settings, CancellationToken cancellationToken = default)
    {
        if (!DomainBlockVisibility.IsKnown(settings.Show) || !DomainBlockVisibility.IsKnown(settings.ShowRationale))
        {
            return "Each setting must be disabled, users or all.";
        }

        foreach (var (key, value) in new[] { (InstanceSettingKeys.DomainBlocksShow, settings.Show), (InstanceSettingKeys.DomainBlocksShowRationale, settings.ShowRationale) })
        {
            var row = await db.InstanceSettings.FirstOrDefaultAsync(x => x.Key == key, cancellationToken);
            if (row is null)
            {
                db.InstanceSettings.Add(new InstanceSetting { Key = key, Value = value });
            }
            else
            {
                row.Value = value;
                row.UpdatedUtc = DateTimeOffset.UtcNow;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// The blocked servers as the about page lists them, or null when the server doesn't show them to this visitor. As
    /// on Mastodon, only suspensions and limits are listed, obfuscated domains are masked, and the public comment is
    /// included only when the reasons are shown too.
    /// </summary>
    public async Task<IReadOnlyList<PublicDomainBlock>?> PublicListAsync(bool signedIn, CancellationToken cancellationToken = default)
    {
        var settings = await GetSettingsAsync(cancellationToken);
        if (!DomainBlockVisibility.Allows(settings.Show, signedIn))
        {
            return null;
        }

        var withComment = DomainBlockVisibility.Allows(settings.ShowRationale, signedIn);
        var blocks = await db.BlockedDomains.AsNoTracking()
            .Where(x => x.Severity != DomainBlockSeverity.Noop)
            .ToListAsync(cancellationToken);
        return [.. blocks
            .OrderBy(x => x.Severity == DomainBlockSeverity.Suspend)
            .ThenBy(x => x.Domain, StringComparer.Ordinal)
            .Select(x => new PublicDomainBlock(
                x.Obfuscate ? Obfuscate(x.Domain) : x.Domain,
                x.Severity == DomainBlockSeverity.Suspend ? "suspend" : "silence",
                withComment && x.PublicComment.Length > 0 ? x.PublicComment : null))];
    }

    /// <summary>
    /// Purges servers suspended, or blocked with reject media, since the last run, each on its own: one that fails is
    /// logged and left for the next run. Returns how many it did.
    /// </summary>
    public async Task<int> RunDueAsync(CancellationToken cancellationToken = default)
    {
        var due = await db.BlockedDomains
            .Where(x => x.PurgedUtc == null && (x.Severity == DomainBlockSeverity.Suspend || x.RejectMedia))
            .OrderBy(x => x.CreatedUtc)
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);
        var done = 0;
        foreach (var id in due)
        {
            try
            {
                await PurgeAsync(id, cancellationToken);
                done++;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Purging for domain block {BlockId} failed; it's tried again on the next run", id);
            }

            // What one left unsaved isn't the next one's to save.
            db.ChangeTracker.Clear();
        }

        return done;
    }

    /// <summary>
    /// Removes what is kept from a suspended server and its subdomains, as Mastodon does for the accounts there: their
    /// follows of people here are rejected and people here's follows of them undone (both sent to the server), boosts
    /// of their posts by people here are undone, and their posts, boosts, comments and likes are deleted. Their account
    /// records stay, so a later block or lookup still knows them. Safe to run again if it stops part way. With reject
    /// media but no suspension, only its custom emoji go: they are the only images Studiofed copies.
    /// </summary>
    public async Task PurgeAsync(Guid blockId, CancellationToken cancellationToken = default)
    {
        var block = await db.BlockedDomains.FirstOrDefaultAsync(x => x.Id == blockId, cancellationToken);
        if (block is null || block.PurgedUtc is not null)
        {
            return;
        }

        if (emojis is not null && (block.Severity == DomainBlockSeverity.Suspend || block.RejectMedia))
        {
            await emojis.PurgeDomainAsync(block.Domain.ToLowerInvariant(), cancellationToken);
        }

        if (block.Severity != DomainBlockSeverity.Suspend)
        {
            block.PurgedUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var domain = block.Domain.ToLowerInvariant();
        var suffix = "." + domain;
        var actors = await db.RemoteActors.AsNoTracking()
            .Where(x => x.Domain.ToLower() == domain || x.Domain.ToLower().EndsWith(suffix))
            .Select(x => new { x.Id, x.Uri, x.Inbox })
            .ToListAsync(cancellationToken);
        var actorIds = actors.Select(x => x.Id).ToList();
        var actorUris = actors.Select(x => x.Uri).ToList();
        var request = Accounts.RequestFor(block.BaseUrl ?? urls.BaseUrl);

        await using var transaction = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var followers = await FollowAnswers.EndAllAsync(db, activityPub, request, actorUris, cancellationToken);

        // People here's follows of them: undone, then removed.
        var byId = actors.ToDictionary(x => x.Id);
        var following = await db.RemoteFollows.Include(x => x.LocalUser)
            .Where(x => actorIds.Contains(x.RemoteActorId))
            .ToListAsync(cancellationToken);
        foreach (var follow in following.Where(x => x.State == RemoteFollowState.Accepted && x.LocalUser is not null))
        {
            var username = follow.LocalUser!.Username;
            Queue(username, "Undo", follow.UndoActivityId(), activityPub.BuildUndoActivity(request, username, new
            {
                id = follow.FollowActivityId,
                type = "Follow",
                actor = urls.Absolute(request, $"/users/{username}"),
                @object = byId[follow.RemoteActorId].Uri
            }), byId[follow.RemoteActorId].Inbox);
        }

        db.RemoteFollows.RemoveRange(following);
        await db.SaveChangesAsync(cancellationToken);
        await (transaction?.CommitAsync(cancellationToken) ?? Task.CompletedTask);

        // Boosts of their posts by people here: undone for the booster's followers, as an unboost would be.
        var localBoosts = await db.RemotePostBoosts.AsNoTracking()
            .Include(x => x.LocalUser)
            .Include(x => x.RemotePost!).ThenInclude(x => x.RemoteActor)
            .Where(x => actorIds.Contains(x.RemotePost!.RemoteActorId))
            .ToListAsync(cancellationToken);
        foreach (var boost in localBoosts.Where(x => x.LocalUser is not null))
        {
            var booster = boost.LocalUser!;
            await boosts.UnboostRemoteAsync(request, new AuthUser(booster.Id, booster.Username, null, booster.Role, null), boost.RemotePost!, cancellationToken);
        }

        db.RemoteBoosts.RemoveRange(await db.RemoteBoosts.Where(x => actorIds.Contains(x.BoosterId)).ToListAsync(cancellationToken));
        db.Comments.RemoveRange(await db.Comments.Where(x => x.RemoteActorId != null && actorUris.Contains(x.RemoteActorId)).ToListAsync(cancellationToken));
        db.LikeActivities.RemoveRange(await db.LikeActivities.Where(x => x.RemoteActorId != null && actorUris.Contains(x.RemoteActorId)).ToListAsync(cancellationToken));
        db.AnnounceActivities.RemoveRange(await db.AnnounceActivities.Where(x => x.RemoteActorId != null && actorUris.Contains(x.RemoteActorId)).ToListAsync(cancellationToken));
        await db.SaveChangesAsync(cancellationToken);

        // Their posts, a page at a time; media, comments, likes and boosts of them go with them.
        while (true)
        {
            var posts = await db.RemotePosts
                .Include(x => x.Media)
                .Where(x => actorIds.Contains(x.RemoteActorId))
                .OrderBy(x => x.Id)
                .Take(PageSize)
                .ToListAsync(cancellationToken);
            if (posts.Count == 0)
            {
                break;
            }

            var postIds = posts.Select(x => x.Id).ToList();
            db.Comments.RemoveRange(await db.Comments.Where(x => x.RemotePostId != null && postIds.Contains(x.RemotePostId.Value)).ToListAsync(cancellationToken));
            db.RemotePostLikes.RemoveRange(await db.RemotePostLikes.Where(x => postIds.Contains(x.RemotePostId)).ToListAsync(cancellationToken));
            db.RemotePostBoosts.RemoveRange(await db.RemotePostBoosts.Where(x => postIds.Contains(x.RemotePostId)).ToListAsync(cancellationToken));
            db.RemoteBoosts.RemoveRange(await db.RemoteBoosts.Where(x => postIds.Contains(x.RemotePostId)).ToListAsync(cancellationToken));
            db.RemotePosts.RemoveRange(posts);
            await db.SaveChangesAsync(cancellationToken);
        }

        block.PurgedUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Purged suspended {Domain}: {Followers} followers rejected, {Following} follows undone, {Actors} accounts", domain, followers, following.Count, actors.Count);
    }

    /// <summary>Splits CSV text into rows of fields (RFC 4180: quoted fields may hold commas, quotes and line breaks).</summary>
    public static List<List<string>> ParseCsv(string text)
    {
        List<List<string>> rows = [];
        List<string> row = [];
        var field = new StringBuilder();
        var quoted = false;
        var i = text.Length > 0 && text[0] == '﻿' ? 1 : 0;
        for (; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    quoted = false;
                }
                else
                {
                    field.Append(c);
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    quoted = true;
                    break;
                case ',':
                    row.Add(field.ToString());
                    field.Clear();
                    break;
                case '\r':
                    break;
                case '\n':
                    EndRow();
                    break;
                default:
                    field.Append(c);
                    break;
            }
        }

        EndRow();
        return rows;

        void EndRow()
        {
            row.Add(field.ToString());
            field.Clear();
            // Blank lines are skipped, as Mastodon's import does.
            if (row.Count > 1 || row[0].Trim().Length > 0)
            {
                rows.Add(row);
            }

            row = [];
        }
    }

    /// <summary>A severity as Mastodon writes it (suspend, silence or noop, any case); a missing one suspends. Null if unknown.</summary>
    public static DomainBlockSeverity? ParseSeverity(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "suspend" => DomainBlockSeverity.Suspend,
        "silence" => DomainBlockSeverity.Silence,
        "noop" => DomainBlockSeverity.Noop,
        _ => null
    };

    // Rails' boolean cast, which Mastodon's import uses: these spellings are false, anything else is true.
    private static bool ParseBool(string? value)
        => value?.Trim().ToLowerInvariant() is { Length: > 0 } text && text is not ("0" or "f" or "false" or "off");

    private static BlockedDomain New(string domain, DomainBlockEdit edit, string? reason, string? baseUrl) => new()
    {
        Domain = domain,
        Severity = edit.Severity,
        Reason = reason?.Trim() ?? string.Empty,
        PublicComment = edit.PublicComment?.Trim() ?? string.Empty,
        RejectMedia = edit.RejectMedia,
        RejectReports = edit.RejectReports,
        Obfuscate = edit.Obfuscate,
        BaseUrl = baseUrl,
        // Otherwise there's nothing to purge.
        PurgedUtc = edit.Severity == DomainBlockSeverity.Suspend || edit.RejectMedia ? null : DateTimeOffset.UtcNow
    };

    private void Queue(string username, string type, string activityId, object activity, string inbox)
        => db.FederatedActivities.Add(new FederatedActivity
        {
            ActivityId = activityId,
            Username = username,
            Type = type,
            PayloadJson = JsonSerializer.Serialize(activity),
            Direction = ActivityDirection.Outbound,
            DestinationInbox = inbox
        });
}

/// <summary>
/// Runs the purges of newly suspended servers (see <see cref="DomainBlocks.RunDueAsync"/>), and ends any follows blocked
/// accounts still have (<see cref="IBlockedUserRepository.EndLeftFollowsAsync"/>), on one replica at a time.
/// </summary>
public sealed class DomainBlockPurgeService(IServiceScopeFactory scopeFactory, IClusterLock clusterLock, ILogger<DomainBlockPurgeService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                await using var held = await clusterLock.TryAcquireAsync("domain-block-purge", stoppingToken);
                if (held is null)
                {
                    continue;
                }

                using var scope = scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IBlockedUserRepository>().EndLeftFollowsAsync(stoppingToken);
                await scope.ServiceProvider.GetRequiredService<DomainBlocks>().RunDueAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Purging suspended domains, or ending the follows of blocked accounts, failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
