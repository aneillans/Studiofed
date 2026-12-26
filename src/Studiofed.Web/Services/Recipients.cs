namespace Studiofed.Web.Services;

/// <summary>Works out who each delivery is for (<see cref="Models.FederatedActivity.RecipientActorId"/>).</summary>
public static class Recipients
{
    /// <summary>
    /// The actor each inbox is reached for, by inbox. Left out are inboxes that more than one of <paramref name="people"/>
    /// have, those used for <paramref name="followers"/> and <paramref name="others"/>, such as relays, as what goes there is
    /// for others too.
    /// </summary>
    public static Dictionary<string, string> Of(IEnumerable<(string Uri, string? Inbox)> people, IEnumerable<FollowerInbox> followers, IEnumerable<string>? others = null)
    {
        var shared = followers.Select(x => x.Destination).Concat(others ?? []).ToHashSet(StringComparer.Ordinal);
        return people.Where(x => !string.IsNullOrWhiteSpace(x.Inbox) && !shared.Contains(x.Inbox!))
            .GroupBy(x => x.Inbox!, x => x.Uri, StringComparer.Ordinal)
            .Where(x => x.Distinct(StringComparer.Ordinal).Count() == 1)
            .ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
    }
}
