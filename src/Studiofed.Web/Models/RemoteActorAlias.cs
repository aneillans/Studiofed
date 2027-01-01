namespace Studiofed.Web.Models;

/// <summary>
/// The key a remote actor's row had before it was merged into another of the same actor. The Mastodon API gives a row's
/// key as the account's id, so apps can still ask for this one.
/// </summary>
public sealed class RemoteActorAlias
{
    /// <summary>The key of the row that's gone.</summary>
    public Guid Id { get; set; }

    /// <summary>The row that stayed.</summary>
    public Guid RemoteActorId { get; set; }
    public RemoteActor? RemoteActor { get; set; }
}
