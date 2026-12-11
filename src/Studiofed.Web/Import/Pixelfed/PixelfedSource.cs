using System.Data.Common;
using System.Globalization;
using MySqlConnector;

namespace Studiofed.Web.Import.Pixelfed;

/// <summary>
/// Reads what the import needs from a Pixelfed database (MySQL/MariaDB or PostgreSQL), read-only. Queries are
/// plain SELECTs that work on both; rows are read by column name, and a column an older Pixelfed lacks reads as null.
/// </summary>
public static class PixelfedSource
{
    private const int Batch = 500;

    /// <param name="usernames">Only these local users (and what concerns them); null or empty for all.</param>
    /// <param name="postsOnly">
    /// Only the users' own statuses, their media and hashtags, and their collections: what a posts-only copy needs.
    /// Nothing about other accounts, likes, follows or the server is read.
    /// </param>
    public static async Task<PixelfedData> ReadAsync(
        DbConnection connection, IReadOnlyCollection<string>? usernames, CancellationToken cancellationToken = default, bool postsOnly = false)
    {
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        if (connection is MySqlConnection)
        {
            // TIMESTAMP columns come back in the session's time zone; ask for UTC.
            await ExecuteAsync(connection, "SET time_zone = '+00:00'", cancellationToken);
        }

        var wanted = usernames is { Count: > 0 } ? new HashSet<string>(usernames, StringComparer.OrdinalIgnoreCase) : null;
        var users = (await QueryAsync(connection, "SELECT * FROM users", cancellationToken))
            .Select(MapUser)
            .Where(x => x.DeletedAt is null && x.ProfileId is not null && !IsDeletedStatus(x.Status))
            .Where(x => wanted is null || wanted.Contains(x.Username))
            .ToList();

        var localProfileIds = users.Select(x => x.ProfileId!.Value).ToHashSet();
        var localProfiles = (await InAsync(connection, "profiles", "id", localProfileIds, cancellationToken))
            .Select(MapProfile)
            .Where(x => x.IsLocal && x.DeletedAt is null)
            .ToList();

        var own = (await InAsync(connection, "statuses", "profile_id", localProfileIds, cancellationToken)).Select(MapStatus).ToList();
        var ownIds = own.Select(x => x.Id).ToHashSet();
        var media = (await InAsync(connection, "media", "status_id", ownIds, cancellationToken)).Select(MapMedia).ToList();
        var hashtags = await HashtagsAsync(connection, ownIds, cancellationToken);
        var collections = (await OptionalAsync(() => InAsync(connection, "collections", "profile_id", localProfileIds, cancellationToken)))
            .Select(x => new PfCollection(Long(x, "id"), Long(x, "profile_id"), Text(x, "title"), Text(x, "description"), Text(x, "visibility"), Date(x, "created_at")))
            .ToList();
        var collectionItems = (await OptionalAsync(() => InAsync(connection, "collection_items", "collection_id", collections.Select(x => x.Id).ToHashSet(), cancellationToken)))
            .Select(x => new PfCollectionItem(Long(x, "collection_id"), Long(x, "order"), Text(x, "object_type"), Long(x, "object_id")))
            .ToList();

        if (postsOnly)
        {
            return new PixelfedData
            {
                Users = users,
                Profiles = localProfiles,
                Statuses = own.Where(x => x.DeletedAt is null).ToList(),
                Media = media,
                Hashtags = hashtags,
                Collections = collections,
                CollectionItems = collectionItems
            };
        }

        var replies = (await InAsync(connection, "statuses", "in_reply_to_id", ownIds, cancellationToken)).Select(MapStatus);
        var boosts = (await InAsync(connection, "statuses", "reblog_of_id", ownIds, cancellationToken)).Select(MapStatus);
        var statuses = own.Concat(replies).Concat(boosts).Where(x => x.DeletedAt is null).DistinctBy(x => x.Id).ToList();

        var likes = (await InAsync(connection, "likes", "status_id", ownIds, cancellationToken))
            .Concat(await InAsync(connection, "likes", "profile_id", localProfileIds, cancellationToken))
            .Select(MapLike)
            .DistinctBy(x => x.Id)
            .ToList();
        var followers = (await InAsync(connection, "followers", "profile_id", localProfileIds, cancellationToken))
            .Concat(await InAsync(connection, "followers", "following_id", localProfileIds, cancellationToken))
            .Select(MapFollower)
            .DistinctBy(x => x.Id)
            .ToList();
        var followRequests = (await OptionalAsync(() => InAsync(connection, "follow_requests", "following_id", localProfileIds, cancellationToken)))
            .Concat(await OptionalAsync(() => InAsync(connection, "follow_requests", "follower_id", localProfileIds, cancellationToken)))
            .Select(MapFollowRequest)
            .DistinctBy(x => x.Id)
            .ToList();
        var filters = (await OptionalAsync(() => InAsync(connection, "user_filters", "user_id", localProfileIds, cancellationToken)))
            .Select(MapUserFilter)
            .ToList();
        var settings = (await OptionalAsync(() => InAsync(connection, "user_settings", "user_id", users.Select(x => x.Id).ToHashSet(), cancellationToken)))
            .Select(x => new PfUserSetting(Long(x, "user_id"), Bool(x, "always_show_cw"), Text(x, "compose_settings")))
            .ToList();

        // The remote accounts that follow, are followed by, like, reply to or boost the local ones.
        var otherIds = statuses.Select(x => x.ProfileId)
            .Concat(likes.Select(x => x.ProfileId))
            .Concat(followers.SelectMany(x => new[] { x.ProfileId, x.FollowingId }))
            .Concat(followRequests.SelectMany(x => new[] { x.FollowerId, x.FollowingId }))
            .Where(x => !localProfileIds.Contains(x))
            .ToHashSet();
        var others = (await InAsync(connection, "profiles", "id", otherIds, cancellationToken)).Select(MapProfile);
        var profiles = localProfiles.Concat(others).DistinctBy(x => x.Id).ToList();

        var avatars = (await InAsync(connection, "avatars", "profile_id", profiles.Select(x => x.Id).ToHashSet(), cancellationToken))
            .Select(MapAvatar)
            .ToList();
        var instances = (await QueryAsync(connection, "SELECT * FROM instances", cancellationToken))
            .Select(x => new PfInstance(Text(x, "domain") ?? string.Empty, Bool(x, "banned")))
            .Where(x => x.Domain.Length > 0)
            .ToList();

        return new PixelfedData
        {
            Users = users,
            Profiles = profiles,
            Statuses = statuses,
            Media = media,
            Likes = likes,
            Followers = followers,
            FollowRequests = followRequests,
            Avatars = avatars,
            Hashtags = hashtags,
            Instances = instances,
            UserFilters = filters,
            UserSettings = settings,
            Collections = collections,
            CollectionItems = collectionItems
        };
    }

    private static bool IsDeletedStatus(string? status) => status is "delete" or "deleted" or "disabled";

    private static PfUser MapUser(Row x) => new(
        Long(x, "id"),
        LongOrNull(x, "profile_id"),
        Text(x, "username") ?? string.Empty,
        Text(x, "email"),
        Text(x, "password"),
        Bool(x, "is_admin"),
        Text(x, "status"),
        Bool(x, "2fa_enabled"),
        Date(x, "created_at"),
        Date(x, "deleted_at"));

    private static PfProfile MapProfile(Row x) => new(
        Long(x, "id"),
        LongOrNull(x, "user_id"),
        Text(x, "domain"),
        Text(x, "username") ?? string.Empty,
        Text(x, "name"),
        Text(x, "bio"),
        Bool(x, "is_private"),
        Text(x, "private_key"),
        Text(x, "public_key"),
        Text(x, "remote_url"),
        Text(x, "inbox_url"),
        Text(x, "sharedInbox") ?? Text(x, "sharedinbox") ?? Text(x, "shared_inbox"),
        Text(x, "outbox_url"),
        Text(x, "followers_url") ?? Text(x, "follower_url"),
        Text(x, "key_id"),
        Text(x, "avatar_url"),
        Text(x, "status"),
        Date(x, "created_at"),
        Date(x, "updated_at"),
        Date(x, "last_fetched_at"),
        Date(x, "deleted_at"));

    private static PfStatus MapStatus(Row x) => new(
        Long(x, "id"),
        Long(x, "profile_id"),
        Text(x, "uri"),
        Text(x, "url"),
        Text(x, "object_url"),
        Text(x, "caption"),
        Text(x, "rendered"),
        Text(x, "type"),
        Text(x, "scope"),
        Text(x, "visibility"),
        LongOrNull(x, "in_reply_to_id"),
        LongOrNull(x, "reblog_of_id"),
        Bool(x, "is_nsfw"),
        Text(x, "cw_summary"),
        Date(x, "created_at"),
        Date(x, "edited_at"),
        Date(x, "deleted_at"));

    private static PfMedia MapMedia(Row x) => new(
        Long(x, "id"),
        LongOrNull(x, "status_id"),
        (int)(LongOrNull(x, "order") ?? 0),
        Text(x, "mime"),
        Text(x, "media_path"),
        Text(x, "thumbnail_path"),
        Text(x, "cdn_url"),
        Text(x, "thumbnail_url"),
        Text(x, "caption"),
        (int?)LongOrNull(x, "width"),
        (int?)LongOrNull(x, "height"),
        Text(x, "blurhash"),
        Date(x, "deleted_at"),
        LongOrNull(x, "license"));

    private static PfLike MapLike(Row x) => new(
        Long(x, "id"), Long(x, "profile_id"), Long(x, "status_id"), Bool(x, "is_comment"), Date(x, "created_at"), Date(x, "deleted_at"));

    private static PfFollower MapFollower(Row x) => new(Long(x, "id"), Long(x, "profile_id"), Long(x, "following_id"), Date(x, "created_at"));

    private static PfFollowRequest MapFollowRequest(Row x) => new(
        Long(x, "id"), Long(x, "follower_id"), Long(x, "following_id"), Text(x, "activity"), Bool(x, "is_rejected"), Date(x, "created_at"));

    private static PfAvatar MapAvatar(Row x) => new(
        Long(x, "profile_id"), Text(x, "media_path"), Text(x, "cdn_url"), Text(x, "remote_url"), Bool(x, "is_remote"), Date(x, "deleted_at"));

    private static PfUserFilter MapUserFilter(Row x) => new(Long(x, "user_id"), Long(x, "filterable_id"), Text(x, "filter_type"));

    private static async Task<List<PfHashtag>> HashtagsAsync(DbConnection connection, IReadOnlyCollection<long> statusIds, CancellationToken cancellationToken)
    {
        var tags = new List<PfHashtag>();
        foreach (var chunk in statusIds.Chunk(Batch))
        {
            var rows = await QueryAsync(connection,
                $"SELECT sh.status_id, h.name FROM status_hashtags sh JOIN hashtags h ON h.id = sh.hashtag_id WHERE sh.status_id IN ({string.Join(',', chunk)})",
                cancellationToken);
            tags.AddRange(rows.Select(x => new PfHashtag(Long(x, "status_id"), Text(x, "name") ?? string.Empty)).Where(x => x.Name.Length > 0));
        }

        return tags;
    }

    // Ids are numbers read from the database itself, so they go into the SQL as literals.
    private static async Task<List<Row>> InAsync(DbConnection connection, string table, string column, IReadOnlyCollection<long> ids, CancellationToken cancellationToken)
    {
        var rows = new List<Row>();
        foreach (var chunk in ids.Chunk(Batch))
        {
            rows.AddRange(await QueryAsync(connection, $"SELECT * FROM {table} WHERE {column} IN ({string.Join(',', chunk)})", cancellationToken));
        }

        return rows;
    }

    // Tables older Pixelfed versions don't have.
    private static async Task<List<Row>> OptionalAsync(Func<Task<List<Row>>> query)
    {
        try
        {
            return await query();
        }
        catch (DbException)
        {
            return [];
        }
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<List<Row>> QueryAsync(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<Row>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new Row(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = await reader.IsDBNullAsync(i, cancellationToken) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    private sealed class Row(StringComparer comparer) : Dictionary<string, object?>(comparer);

    private static object? Value(Row row, string column) => row.TryGetValue(column, out var value) ? value : null;

    private static string? Text(Row row, string column) => Value(row, column) switch
    {
        null => null,
        string s => s,
        byte[] bytes => System.Text.Encoding.UTF8.GetString(bytes),
        var other => Convert.ToString(other, CultureInfo.InvariantCulture)
    };

    private static long Long(Row row, string column) => LongOrNull(row, column) ?? 0;

    private static long? LongOrNull(Row row, string column) => Value(row, column) switch
    {
        null => null,
        string s => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null,
        bool b => b ? 1 : 0,
        var other => Convert.ToInt64(other, CultureInfo.InvariantCulture)
    };

    private static bool Bool(Row row, string column) => Value(row, column) switch
    {
        null => false,
        bool b => b,
        string s => s is "1" or "t" or "true" or "TRUE" or "True",
        var other => Convert.ToInt64(other, CultureInfo.InvariantCulture) != 0
    };

    // Pixelfed writes times in UTC.
    private static DateTimeOffset? Date(Row row, string column) => Value(row, column) switch
    {
        DateTimeOffset offset => offset.ToUniversalTime(),
        DateTime time => new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)),
        string s when DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) => parsed,
        _ => null
    };
}
