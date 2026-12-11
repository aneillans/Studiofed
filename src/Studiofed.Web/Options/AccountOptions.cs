namespace Studiofed.Web.Options;

/// <summary>What happens to accounts an admin suspends. Defaults follow Mastodon's.</summary>
public sealed class AccountOptions
{
    public const string SectionName = "Accounts";

    /// <summary>
    /// A suspended account is deleted this many days after its suspension, unless it's lifted first: 30, as Mastodon's
    /// fixed delay. 0 keeps suspended accounts until an admin deletes them.
    /// </summary>
    public int SuspendedDeletionDays { get; set; } = 30;

    /// <summary>
    /// Days an account must wait after moving before it can move again: 30, as Mastodon's
    /// <c>AccountMigration::COOLDOWN_PERIOD</c>. 0 for no wait.
    /// </summary>
    public int MoveCooldownDays { get; set; } = 30;

    /// <summary>
    /// Days during which another <c>Move</c> from the same remote account is ignored once one has been acted on: 7, as
    /// Mastodon's <c>PROCESSING_COOLDOWN</c>. Stops a server from bouncing people's follows between accounts.
    /// </summary>
    public int IncomingMoveCooldownDays { get; set; } = 7;
}
