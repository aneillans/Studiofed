namespace Studiofed.Web.Options;

public sealed class FederationOptions
{
    public const string SectionName = "Federation";

    public string DefaultAdminUsername { get; set; } = "admin";
    // Optional public address, such as https://studiofed.example. Every URL we publish to other servers
    // starts with it; unset, they follow the request's scheme and host.
    public string? PublicBaseUrl { get; set; }
    // Optional domain used in acct:user@domain handles. Defaults to PublicBaseUrl's host, then the request's.
    public string? HandleDomain { get; set; }
    // Optional domain accepted for WebFinger resource host validation.
    public string? WebFingerDomain { get; set; }
    // Lets federation requests reach private, loopback and link-local addresses and plain http servers.
    // Off in production, where it would let anyone make the server fetch internal URLs; on for local
    // development between instances on one machine.
    public bool AllowLocalNetwork { get; set; }

    // Sign our GET requests for actors and posts. Servers in Mastodon's secure mode (AUTHORIZED_FETCH)
    // refuse unsigned fetches; most others accept either.
    public bool SignedFetch { get; set; } = true;

    // Check the HTTP signature on every activity delivered to an inbox. Turning it off lets anyone send
    // activities as any account, so it's only for local testing; the API logs a warning when it's off.
    public bool VerifyInboundSignatures { get; set; } = true;
    // Whether the instance takes part in relays until an admin sets it in Ops (then the stored value wins). On, as
    // on Mastodon, where subscribing to a relay is enough for posts to go to it.
    public bool RelayEnabled { get; set; } = true;

    // How long a post a relay brought is kept when nothing else keeps it (nobody here follows its author and no
    // followed account boosted it). 0 keeps it, as Mastodon does unless its content retention is set.
    public int RelayedPostRetentionDays { get; set; }

    // Relays that are sent public posts without being followed. Nothing is taken from them as a relay: for that,
    // subscribe to the relay in Admin.
    public string[] RelayInboxes { get; set; } = [];

    /// <summary>
    /// Who can read posts kept from other servers (their pages, and the posts on a remote account's page): anyone,
    /// as Mastodon allows by default, or only people signed in here. Followers-only posts always need a signed-in
    /// follower.
    /// </summary>
    public RemoteContentAccess RemoteContentAccess { get; set; } = RemoteContentAccess.Public;

    /// <summary>
    /// Serves the addresses a Pixelfed server used on this domain, for servers imported with import-pixelfed:
    /// posts at /p/{username}/{id}, the shared inbox at /f/inbox, and the old web pages and image paths
    /// (/i/web/…, /storage/…). Off by default; imported posts keep their Pixelfed ids either way.
    /// </summary>
    public bool PixelfedCompatibility { get; set; }

    /// <summary>How many queued deliveries the worker takes at a time (1-500).</summary>
    public int DeliveryBatchSize { get; set; } = 50;

    /// <summary>How many deliveries are sent at once (1-64).</summary>
    public int DeliveryConcurrency { get; set; } = 8;

    /// <summary>
    /// How many deliveries go to one server at once (1-16), so one slow server can't hold up the rest or be flooded.
    /// Deliveries to the same inbox always go one at a time, in the order they were queued.
    /// </summary>
    public int DeliveryPerHostConcurrency { get; set; } = 2;

    /// <summary>
    /// Seconds the worker waits before looking again once the queue is empty (1-300). While a full batch was taken,
    /// it goes straight on to the next.
    /// </summary>
    public int DeliveryIdleSeconds { get; set; } = 10;
}

public enum RemoteContentAccess
{
    /// <summary>Anyone, signed in or not.</summary>
    Public,

    /// <summary>Only people signed in here.</summary>
    Authenticated
}

