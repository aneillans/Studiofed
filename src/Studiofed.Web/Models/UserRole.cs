using System.Text.Json.Serialization;

namespace Studiofed.Web.Models;

/// <summary>
/// What a local account may do on the server, after Mastodon's default roles. Moderators handle reports, remote user
/// blocks, sign-ups and suspending ordinary accounts; admins can do everything (see the README's "User roles").
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<UserRole>))]
public enum UserRole
{
    User = 0,
    Moderator = 1,
    Admin = 2
}
